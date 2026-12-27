using MediaHub.Http;

namespace MediaHub.Accounts;

/// <summary>Les essais de connexion ratés d'une même adresse : chacun rallonge l'attente du suivant, et après dix en cinq minutes plus rien n'est vérifié (429).</summary>
public sealed class LoginThrottle(TimeProvider clock)
{
    private const int Free = 3;
    private const int Limit = 10;
    private const int Sweep = 1024;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, List<DateTimeOffset>> _failures = [];
    private readonly Lock _lock = new();

    /// <summary>L'attente avant de vérifier cet essai.</summary>
    public TimeSpan Delay(string address)
    {
        lock (_lock)
        {
            List<DateTimeOffset> recent = Recent(address);

            if (recent.Count >= Limit)
                throw new HttpError(429, $"trop d'essais : réessaie dans {(int)(Window - (clock.GetUtcNow() - recent[0])).TotalSeconds + 1} s");

            return TimeSpan.FromSeconds(Math.Min(5, 0.4 * Math.Pow(2, Math.Max(0, recent.Count - Free))));
        }
    }

    public void Failed(string address)
    {
        lock (_lock)
        {
            if (_failures.Count > Sweep)
                foreach (string other in _failures.Keys.ToArray())
                    Recent(other);

            List<DateTimeOffset> recent = Recent(address);
            recent.Add(clock.GetUtcNow());
            _failures[address] = recent;
        }
    }

    public void Passed(string address)
    {
        lock (_lock)
            _failures.Remove(address);
    }

    private List<DateTimeOffset> Recent(string address)
    {
        if (!_failures.TryGetValue(address, out List<DateTimeOffset>? times))
            return [];

        times.RemoveAll(x => clock.GetUtcNow() - x >= Window);

        if (times.Count == 0)
            _failures.Remove(address);

        return times;
    }
}
