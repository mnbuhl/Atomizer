using System.Collections.Concurrent;

namespace Atomizer.Processing;

/// <summary>
/// Tracks the jobs a queue pump has leased and not yet finished with, whether running or waiting for a worker.
/// </summary>
internal sealed class InFlightJobs
{
    private readonly ConcurrentDictionary<Guid, byte> _jobIds = new ConcurrentDictionary<Guid, byte>();

    public bool Contains(Guid jobId) => _jobIds.ContainsKey(jobId);

    public void Add(IEnumerable<AtomizerJob> jobs)
    {
        foreach (var job in jobs)
        {
            _jobIds[job.Id] = 0;
        }
    }

    public void Remove(Guid jobId) => _jobIds.TryRemove(jobId, out _);

    public void Remove(IEnumerable<AtomizerJob> jobs)
    {
        foreach (var job in jobs)
        {
            Remove(job.Id);
        }
    }

    public IReadOnlyCollection<Guid> Snapshot() => _jobIds.Keys.ToArray();
}
