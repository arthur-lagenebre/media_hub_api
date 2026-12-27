using System.Text.Json.Nodes;
using MediaHub.Catalog;
using MediaHub.Data;

namespace MediaHub.Playback;

/// <summary>Les conversions ffmpeg en cours, au plus HUB_MAX_STREAMS à la fois.</summary>
public sealed class Streams(HubConfig config)
{
    private readonly SemaphoreSlim _slots = new(config.MaxStreams, config.MaxStreams);
    private int _active;

    public int Active => Volatile.Read(ref _active);
    public int Max => config.MaxStreams;

    /// <summary>Une place, ou null quand toutes sont prises.</summary>
    public IDisposable? TryEnter()
    {
        if (!_slots.Wait(0))
            return null;

        Interlocked.Increment(ref _active);

        return new Slot(this);
    }

    private sealed class Slot(Streams owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0)
                return;

            Interlocked.Decrement(ref owner._active);
            owner._slots.Release();
        }
    }
}

/// <summary>Le résumé ffprobe d'un fichier : celui de la base, sinon une sonde faite à la lecture et gardée en base.</summary>
public sealed class ProbeCache(HubConfig config, Database db)
{
    /// <summary>Le résumé gardé en base, sinon une sonde maintenant, gardée en base (500 si elle échoue). Un résumé d'une version plus ancienne sert tel quel : c'est l'analyse en fond qui le refait, jamais la lecture.</summary>
    public async Task<ProbeSummary> OfAsync(EntryRow entry, string path, CancellationToken cancel)
    {
        if (ProbeSummary.Parse(entry.ProbeText) is ProbeSummary kept)
            return kept.For(path);

        JsonObject raw = await Probe.RunAsync(config.Ffprobe, path, cancel);
        db.SetProbe(entry.Id, raw);

        return ProbeSummary.Read(raw).For(path);
    }

    /// <summary>Le texte de la sonde d'un fichier, tel que la base le garde.</summary>
    public string? TextOf(EntryRow entry) => string.IsNullOrEmpty(entry.ProbeText) ? db.One("SELECT probe FROM entries WHERE id=@1", x => x.Text("probe"), entry.Id) : entry.ProbeText;
}

