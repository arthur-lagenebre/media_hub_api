namespace MediaHub;

/// <summary>Où un chemin se trouve par rapport à un dossier, sans rien lire sur le disque.</summary>
public static class DiskPath
{
    /// <summary>`path` est-il quelque part sous `folder` (et pas `folder` lui-même) ? Les deux sont complets et sans barre finale, sauf la racine d'un disque (« D:\ », « / »), qui garde la sienne.</summary>
    public static bool IsBelow(string path, string folder, StringComparison casing = StringComparison.Ordinal)
    {
        string start = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;

        return path.Length > start.Length && path.StartsWith(start, casing);
    }
}
