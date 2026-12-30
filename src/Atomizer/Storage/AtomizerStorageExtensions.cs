using Atomizer.Abstractions;

namespace Atomizer;

/// <summary>
/// Dispatches writes through the lease required by their storage backend.
/// </summary>
public static class AtomizerStorageExtensions
{
    /// <summary>Inserts a job, holding the partition sequence lease when the storage requires it.</summary>
    public static Task<Guid> InsertWithLeaseAsync(
        this IAtomizerStorage storage,
        AtomizerJob job,
        CancellationToken cancellationToken
    ) =>
        job.PartitionKey is not null && storage is IAtomizerWriteLeaseStorage leasingStorage
            ? leasingStorage.ExecuteInWriteLeaseAsync(
                QueueKey.PartitionSequences,
                ct => storage.InsertAsync(job, ct),
                cancellationToken
            )
            : storage.InsertAsync(job, cancellationToken);

    /// <summary>Executes a schedule write under the scheduler lease when the storage requires it.</summary>
    public static Task<TResult> ExecuteScheduleWriteAsync<TResult>(
        this IAtomizerStorage storage,
        Func<CancellationToken, Task<TResult>> write,
        CancellationToken cancellationToken
    ) =>
        storage is IAtomizerWriteLeaseStorage leasingStorage
            ? leasingStorage.ExecuteInWriteLeaseAsync(QueueKey.Scheduler, write, cancellationToken)
            : write(cancellationToken);
}
