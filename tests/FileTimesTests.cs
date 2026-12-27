using System.Diagnostics;
using MediaHub.Media;

namespace MediaHub.Tests;

/// <summary>La date de modification des ETag et des clés d'images : la nanoseconde sous Linux, comme `st_mtime_ns` du hub Python.</summary>
public sealed class FileTimesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void KeepsTheFileSystemPrecision()
    {
        string path = Path.Combine(_folder, "Sous-titres é.srt");
        File.WriteAllText(path, "1");

        if (OperatingSystem.IsLinux())
        {
            using Process touch = Process.Start("touch", ["-d", "@1700000000.123456789", path])!;
            touch.WaitForExit();
            Assert.Equal(0, touch.ExitCode);
            Assert.Equal(1_700_000_000_123_456_789, FileTimes.Nanoseconds(new FileInfo(path)));
        }
        else
        {
            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddTicks(17_000_000_001_234_567));
            Assert.Equal(1_700_000_000_123_456_700, FileTimes.Nanoseconds(new FileInfo(path)));
        }
    }
}
