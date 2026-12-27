namespace MediaHub.Data;

/// <summary>Le verrou de HUB_DATA (le fichier hub.lock) : le serveur le prend au démarrage et le garde tant qu'il tourne ; une restauration le prend avant de toucher aux données.
/// Un verrou du système, que le processus perd en s'arrêtant, même brutalement : flock sous Linux et macOS, l'octet 0 du fichier verrouillé sous Windows, comme le hub Python.</summary>
public static class RunLock
{
    public const string Name = "hub.lock";

    /// <summary>Prend le verrou sans attendre (le fichier est créé s'il manque) ; la poignée à garder ouverte, ou null s'il est déjà pris.</summary>
    public static FileStream? Hold(string data)
    {
        Directory.CreateDirectory(data);
        FileStream? handle = null;

        try
        {
            handle = new FileStream(Path.Combine(data, Name), FileMode.OpenOrCreate, FileAccess.ReadWrite, OperatingSystem.IsWindows() ? FileShare.ReadWrite | FileShare.Delete : FileShare.None);

            if (OperatingSystem.IsWindows())
                handle.Lock(0, 1);

            return handle;
        }
        catch (IOException)
        {
            handle?.Dispose();

            return null;
        }
    }

    /// <summary>Rend le verrou pris par Hold ; null ne fait rien.</summary>
    public static void Release(FileStream? handle)
    {
        if (handle is null)
            return;

        try
        {
            if (OperatingSystem.IsWindows())
                handle.Unlock(0, 1);
        }
        catch (IOException)
        {
        }
        finally
        {
            handle.Dispose();
        }
    }
}
