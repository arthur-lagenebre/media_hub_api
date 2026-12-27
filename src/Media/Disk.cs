namespace MediaHub.Media;

/// <summary>Les fichiers que le serveur pose dans HUB_DATA (caches d'images et de sous-titres).</summary>
public static class Disk
{
    /// <summary>Écrit d'un bloc (fichier temporaire, puis remplacement) : une requête qui arrive en même temps ne lit jamais un fichier à moitié écrit.</summary>
    public static void WriteAtomic(string path, byte[] data)
    {
        string temporary = $"{path}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllBytes(temporary, data);
            File.Move(temporary, path, true);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (IOException)
            {
            }

            throw;
        }
    }
}
