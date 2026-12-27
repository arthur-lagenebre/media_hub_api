using System.Diagnostics;
using MediaHub.Inbox;

namespace MediaHub.Tests;

/// <summary>La place libre de la boîte de réception se mesure sur son propre volume, comme `shutil.disk_usage` du hub Python.</summary>
public sealed class InboxSpaceTests
{
    [Fact]
    public void MeasuresTheFolderVolume()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm"))
        {
            Assert.InRange(InboxStore.FreeSpace(Path.GetTempPath()), 1, long.MaxValue);
            return;
        }

        using Process df = Process.Start(new ProcessStartInfo("df", ["-B1", "--output=avail", "/dev/shm", "/"]) { RedirectStandardOutput = true })!;
        long[] free = [.. df.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(1).Select(long.Parse)];
        df.WaitForExit();

        Assert.NotEqual(free[0], free[1]);
        Assert.InRange(InboxStore.FreeSpace("/dev/shm"), free[0] - (1 << 20), free[0] + (1 << 20));
    }
}
