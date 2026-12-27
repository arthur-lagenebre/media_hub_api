using MediaHub.Data;

namespace MediaHub.Tests;

/// <summary>Le verrou de HUB_DATA : un seul le tient à la fois.</summary>
public sealed class RunLockTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void OnlyOneHoldsTheLock()
    {
        string data = Path.Combine(_folder, "pas", "encore");
        FileStream? held = RunLock.Hold(data);

        Assert.NotNull(held);
        Assert.True(File.Exists(Path.Combine(data, "hub.lock")));
        Assert.Null(RunLock.Hold(data));

        RunLock.Release(held);
        FileStream? again = RunLock.Hold(data);
        Assert.NotNull(again);
        RunLock.Release(again);
        RunLock.Release(null);
    }
}
