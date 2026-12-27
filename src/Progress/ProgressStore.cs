using MediaHub.Data;
using MediaHub.Http;
using Microsoft.Data.Sqlite;

namespace MediaHub.Progress;

public sealed record MediaItem(string Id, string Library, string Type)
{
    public static MediaItem Read(SqliteDataReader row) => new(row.Text("id"), row.Text("lib"), row.Text("type"));
}

public sealed record MediaEntry(string Id, string Library, long? Season, double Duration)
{
    public static MediaEntry Read(SqliteDataReader row) => new(row.Text("id"), row.Text("lib"), row.LongOrNull("season"), row.DoubleOrNull("duration") ?? 0);
}

/// <summary>Où en est chaque compte, ses avis, et ce qu'il a retiré de « Reprendre ».</summary>
public sealed class ProgressStore(Database db)
{
    public MediaItem Item(string id) => db.One("SELECT id, lib, type FROM items WHERE id=@1", MediaItem.Read, id) ?? throw new HttpError(404, "élément inconnu");

    public MediaEntry Entry(string id) => db.One("SELECT id, lib, season, duration FROM entries WHERE id=@1", MediaEntry.Read, id) ?? throw new HttpError(404, "fichier inconnu");

    public List<MediaEntry> Entries(string itemId) => db.Query("SELECT id, lib, season, duration FROM entries WHERE item_id=@1", MediaEntry.Read, itemId);

    /// <summary>Marque ces fichiers vus, ou les remet à « jamais commencé ».</summary>
    public void Mark(string profile, IReadOnlyCollection<MediaEntry> entries, bool seen) => db.Write(connection =>
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        foreach (MediaEntry entry in entries)
        {
            if (seen)
                connection.Execute("INSERT INTO progress(profile, entry_id, position, duration, done, updated) VALUES(@1,@2,@3,@3,1,@4) ON CONFLICT(profile, entry_id) DO UPDATE SET position=excluded.position, duration=excluded.duration, done=excluded.done, updated=excluded.updated", profile, entry.Id, entry.Duration, now);
            else
                connection.Execute("DELETE FROM progress WHERE profile=@1 AND entry_id=@2", profile, entry.Id);
        }

        return entries.Count;
    });

    /// <summary>Pose l'avis du compte, ou l'efface (null).</summary>
    public void Rate(string profile, string itemId, string? rating)
    {
        if (rating is null)
            db.Execute("DELETE FROM ratings WHERE user_id=@1 AND item_id=@2", profile, itemId);
        else
            db.Execute("INSERT INTO ratings(user_id, item_id, rating, updated) VALUES(@1,@2,@3,@4) ON CONFLICT(user_id, item_id) DO UPDATE SET rating=excluded.rating, updated=excluded.updated", profile, itemId, rating, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    /// <summary>Retire l'élément de « Reprendre » jusqu'à la prochaine lecture : on retient la date de la dernière.</summary>
    public void Dismiss(string profile, string itemId) => db.Write(connection =>
    {
        long latest = connection.Number("SELECT MAX(p.updated) FROM progress p JOIN entries e ON e.id=p.entry_id WHERE p.profile=@1 AND e.item_id=@2", profile, itemId);
        connection.SetValue($"dismiss:{profile}:{itemId}", latest);

        return latest;
    });
}
