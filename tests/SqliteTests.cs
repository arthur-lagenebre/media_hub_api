using System.Diagnostics;
using MediaHub.Data;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>Database et DerivedCache sur un vrai fichier SQLite en WAL, ouvert comme le hub Python l'ouvre.</summary>
public sealed class SqliteTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;
    private readonly Database _db;

    public SqliteTests()
    {
        string path = Path.Combine(_folder, "hub.db");

        using (SqliteConnection connection = Raw(path))
        {
            connection.Execute("PRAGMA journal_mode=WAL");
            connection.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT, n INTEGER)");
            connection.Execute("CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT)");
        }

        _db = new Database(path);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void ParametersAreBoundInOrderAndNullStaysNull()
    {
        Assert.Equal(1, _db.Execute("INSERT INTO t(name, n) VALUES(@1, @2)", "l'été \"x\"; DROP TABLE t; --", null));
        Assert.Equal(1, _db.Execute("INSERT INTO t(n, name) VALUES(@2, @1)", "b", 7L));
        List<(string? Name, long? N)> rows = _db.Query("SELECT name, n FROM t ORDER BY id", x => (x.TextOrNull("name"), x.LongOrNull("n")));
        Assert.Equal([("l'été \"x\"; DROP TABLE t; --", null), ("b", 7L)], rows);
        Assert.Equal("b|b|7", _db.One("SELECT @1 || '|' || @1 || '|' || @2 AS v", x => x.Text("v"), "b", 7));
        Assert.Null(_db.One("SELECT name FROM t WHERE name=@1", x => x.Text("name"), (object?)null));
        Assert.Null(_db.One("SELECT name FROM t WHERE id=@1", x => x.Text("name"), 99));
    }

    [Fact]
    public void ForeignKeysStayOffAsInThePythonHub()
    {
        using SqliteConnection connection = _db.Open();
        Assert.Equal(0, connection.Number("PRAGMA foreign_keys"));
    }

    [Fact]
    public void WriteCommitsItsWork()
    {
        long id = _db.Write(x =>
        {
            x.Execute("INSERT INTO t(name) VALUES(@1)", "a");
            return x.Number("SELECT last_insert_rowid()");
        });

        Assert.Equal("a", _db.One("SELECT name FROM t WHERE id=@1", x => x.Text("name"), id));
    }

    [Fact]
    public void WriteRollsEverythingBackOnException()
    {
        _db.Execute("INSERT INTO t(name) VALUES('kept')");

        Assert.Throws<InvalidOperationException>(() => _db.Write<int>(x =>
        {
            x.Execute("INSERT INTO t(name) VALUES(@1)", "lost");
            x.Execute("UPDATE t SET name=@1 WHERE name='kept'", "changed");
            throw new InvalidOperationException("panne");
        }));

        Assert.Equal(["kept"], _db.Query("SELECT name FROM t", x => x.Text("name")));
    }

    [Fact]
    public void WriteLocksTheDatabaseFromTheStart()
    {
        _db.Write(_ =>
        {
            using SqliteConnection other = Raw(Path.Combine(_folder, "hub.db"), timeout: 1);
            SqliteException refused = Assert.Throws<SqliteException>(() => other.Execute("BEGIN IMMEDIATE"));
            Assert.Equal(5, refused.SqliteErrorCode);
            return 0;
        });
    }

    [Fact]
    public async Task WriteWaitsForAnotherWriterInsteadOfFailing()
    {
        using SqliteConnection other = Raw(Path.Combine(_folder, "hub.db"));
        other.Execute("BEGIN IMMEDIATE");
        other.Execute("INSERT INTO t(name) VALUES('first')");
        var release = Task.Run(async () =>
        {
            await Task.Delay(800, TestContext.Current.CancellationToken);
            other.Execute("COMMIT");
        }, TestContext.Current.CancellationToken);

        var clock = Stopwatch.StartNew();
        _db.Write(x => x.Execute("INSERT INTO t(name) VALUES('second')"));
        Assert.True(clock.ElapsedMilliseconds >= 500, $"{clock.ElapsedMilliseconds} ms");
        await release;
        Assert.Equal(["first", "second"], _db.Query("SELECT name FROM t ORDER BY id", x => x.Text("name")));
    }

    [Fact]
    public void CacheIsKeptWhileNobodyWrites()
    {
        using var cache = new DerivedCache(_db);
        int builds = 0;
        cache.Get("x", () => new object[] { ++builds });
        _db.Query("SELECT * FROM t", x => x.Long("id"));
        cache.Get("x", () => new object[] { ++builds });
        Assert.Equal(1, builds);
    }

    [Fact]
    public void CacheExpiresWhenAnotherConnectionWrites()
    {
        using var cache = new DerivedCache(_db);
        Assert.Equal(0L, cache.Get("count", () => new Box(_db.Query("SELECT count(*) AS c FROM t", x => x.Long("c"))[0])).Value);

        _db.Execute("INSERT INTO t(name) VALUES('a')");
        Assert.Equal(1L, cache.Get("count", () => new Box(_db.Query("SELECT count(*) AS c FROM t", x => x.Long("c"))[0])).Value);

        // Une connexion hors du pool, comme celle d'un autre processus.
        using (SqliteConnection outside = Raw(Path.Combine(_folder, "hub.db")))
            outside.Execute("INSERT INTO t(name) VALUES('b')");

        Assert.Equal(2L, cache.Get("count", () => new Box(_db.Query("SELECT count(*) AS c FROM t", x => x.Long("c"))[0])).Value);
    }

    [Fact]
    public void CacheExpiresOnARolledBackWriteOnlyIfSomethingWasCommitted()
    {
        using var cache = new DerivedCache(_db);
        int builds = 0;
        cache.Get("x", () => new object[] { ++builds });

        Assert.Throws<InvalidOperationException>(() => _db.Write<int>(x =>
        {
            x.Execute("INSERT INTO t(name) VALUES('lost')");
            throw new InvalidOperationException();
        }));

        cache.Get("x", () => new object[] { ++builds });
        Assert.Equal(1, builds);
    }

    [Fact]
    public async Task ReadsAndWritesAtTheSameTimeNeverHitALockedDatabase()
    {
        using var cache = new DerivedCache(_db);
        CancellationToken token = TestContext.Current.CancellationToken;
        IEnumerable<Task> writers = Enumerable.Range(0, 8).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < 40; i++)
            {
                _db.Write(x =>
                {
                    long count = x.Number("SELECT count(*) FROM t");
                    return x.Execute("INSERT INTO t(name, n) VALUES(@1, @2)", $"w{w}", count);
                });

                _db.Execute("INSERT INTO kv(key, value) VALUES(@1, @2) ON CONFLICT(key) DO UPDATE SET value=excluded.value", $"k{w}", i.ToString());
            }
        }, token));
        IEnumerable<Task> readers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                _db.Query("SELECT name, n FROM t", x => x.TextOrNull("name"));
                cache.Get("count", () => new Box(_db.Query("SELECT count(*) AS c FROM t", x => x.Long("c"))[0]));
            }
        }, token));
        await Task.WhenAll(writers.Concat(readers));
        Assert.Equal(320, _db.Query("SELECT count(*) AS c FROM t", x => x.Long("c"))[0]);
        Assert.Equal(320, _db.Query("SELECT count(DISTINCT n) AS c FROM t", x => x.Long("c"))[0]);
        Assert.Equal(320L, cache.Get("count", () => new Box(_db.Query("SELECT count(*) AS c FROM t", x => x.Long("c"))[0])).Value);
    }

    private static SqliteConnection Raw(string path, int timeout = 30)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = timeout }.ToString());
        connection.Open();

        return connection;
    }

    private sealed record Box(long Value);
}
