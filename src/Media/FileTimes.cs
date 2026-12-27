using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace MediaHub.Media;

/// <summary>La date de modification d'un fichier en nanosecondes depuis 1970, comme `st_mtime_ns` du hub Python : elle entre dans les ETag et les clés des images réduites.</summary>
public static class FileTimes
{
    private const int CurrentDirectory = -100;
    private const uint ModificationTime = 0x40;
    private const int Seconds = 112;
    private const int Fraction = 120;

    private static bool _unavailable = !OperatingSystem.IsLinux();

    /// <summary>Sous Linux, la date exacte que lit `statx` (ext4 garde la nanoseconde, .NET l'arrondit à cent) ; ailleurs, ou si `statx` manque, celle de .NET : NTFS ne garde que cent nanosecondes.</summary>
    public static long Nanoseconds(FileInfo info)
    {
        if (!_unavailable)
        {
            try
            {
                byte[] buffer = new byte[256];

                if (Statx(CurrentDirectory, info.FullName, 0, ModificationTime, buffer) == 0)
                    return BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(Seconds)) * 1_000_000_000 + BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(Fraction));
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                _unavailable = true;
            }
        }

        return (info.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks * 100;
    }

    /// <summary>`statx(2)` de la libc : la structure rendue a la même disposition sur toutes les architectures, `stx_mtime` à l'octet 112.</summary>
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);
}
