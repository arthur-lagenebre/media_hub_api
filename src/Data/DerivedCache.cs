using Microsoft.Data.Sqlite;

namespace MediaHub.Data;

/// <summary>Garde en mémoire ce qui se calcule sur toute la base (index des personnes, qualité des films…) jusqu'à la prochaine écriture, d'où qu'elle vienne : SQLite change `data_version` dès qu'une autre connexion, même d'un autre processus, a écrit.</summary>
public sealed class DerivedCache(Database db) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (long Version, object Value)> _values = [];

    /// <summary>La même connexion du début à la fin, et qui n'écrit jamais : `data_version` ne se compare que sur elle.</summary>
    private readonly SqliteConnection _watcher = db.Open();

    public T Get<T>(string name, Func<T> build) where T : class
    {
        // La version se lit avant de construire : une écriture survenue entre-temps périme la valeur dès l'appel suivant, jamais l'inverse.
        long version = Version();

        lock (_lock)
            if (_values.TryGetValue(name, out (long Version, object Value) kept) && kept.Version == version)
                return (T)kept.Value;

        T value = build();

        lock (_lock)
            _values[name] = (version, value);

        return value;
    }

    public void Dispose() => _watcher.Dispose();

    private long Version()
    {
        lock (_lock)
            return _watcher.Number("PRAGMA data_version");
    }
}
